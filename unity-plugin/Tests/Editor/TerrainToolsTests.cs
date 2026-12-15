// TerrainToolsTests — manage_terrain end to end through ToolRegistry.Execute
// (create, every height op with exact expected values, heightmap round
// trips, splat painting confined to its area, slope/height rules, layer
// removal, seeded tree placement with limits, details) plus the pure
// TerrainOps math. Assets land under Assets/__UnityMcpTestsWorld (deleted in
// TearDown); scene objects are destroyed.

#if UNITY_EDITOR && UNITY_MCP_HAS_TERRAIN

using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class TerrainToolsTests
    {
        internal const string WorldRoot = "Assets/__UnityMcpTestsWorld";
        private readonly List<GameObject> _objects = new List<GameObject>();
        private int _counter;

        [SetUp]
        public void SetUp()
        {
            if (!AssetDatabase.IsValidFolder(WorldRoot)) AssetDatabase.CreateFolder("Assets", "__UnityMcpTestsWorld");
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _objects) if (go != null) Object.DestroyImmediate(go);
            _objects.Clear();
            AssetDatabase.DeleteAsset(WorldRoot);
        }

        // ── helpers ───────────────────────────────────────────────────

        /// <summary>A 100x50x100 m terrain at the origin with a 65² heightmap and 64² splat map.</summary>
        private Terrain MakeTerrain(string name = null, Vector3? position = null)
        {
            name = name ?? "T" + (++_counter);
            var args = new List<(string, object)>
            {
                ("action", "create"), ("name", name), ("size", L(100.0, 50.0, 100.0)),
                ("heightmapResolution", 65L), ("alphamapResolution", 64L), ("detailResolution", 64L),
                ("dataPath", $"{WorldRoot}/{name}.asset")
            };
            if (position.HasValue) args.Add(("position", L((double)position.Value.x, (double)position.Value.y, (double)position.Value.z)));
            var r = Exec("manage_terrain", args.ToArray());
            AssertOk(r);
            var go = GameObject.Find(name);
            Assert.IsNotNull(go, MiniJSON.Serialize(r));
            _objects.Add(go);
            return go.GetComponent<Terrain>();
        }

        private static string Target(Terrain t) => ObjectRefResolver.HierarchyPath(t.gameObject);

        private static Dictionary<string, object> Terr(Terrain t, params (string key, object value)[] args)
        {
            var list = args.ToList();
            list.Add(("target", Target(t)));
            return Exec("manage_terrain", list.ToArray());
        }

        /// <summary>Height (m above base) at world (x,z).</summary>
        private static float H(Terrain t, float x, float z) =>
            t.terrainData.GetInterpolatedHeight((x - t.transform.position.x) / t.terrainData.size.x, (z - t.transform.position.z) / t.terrainData.size.z);

        private static string MakeTexture(string name, Color c)
        {
            var tex = new Texture2D(4, 4);
            tex.SetPixels(Enumerable.Repeat(c, 16).ToArray());
            var path = $"{WorldRoot}/{name}.png";
            File.WriteAllBytes(path, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            return path;
        }

        private static string MakeTreePrefab(string name = "Tree")
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            go.name = name;
            var path = $"{WorldRoot}/{name}.prefab";
            PrefabUtility.SaveAsPrefabAsset(go, path);
            Object.DestroyImmediate(go);
            return path;
        }

        // ── create / get ──────────────────────────────────────────────

        [Test]
        public void Create_MakesTerrainDataAssetGameObjectAndCollider()
        {
            var t = MakeTerrain("Island");
            var td = t.terrainData;
            Assert.AreEqual($"{WorldRoot}/Island.asset", AssetDatabase.GetAssetPath(td));
            Assert.AreEqual(65, td.heightmapResolution);
            Assert.AreEqual(64, td.alphamapResolution);
            Assert.AreEqual(new Vector3(100, 50, 100), td.size);
            Assert.IsNotNull(t.GetComponent<TerrainCollider>());
            Assert.AreEqual(td, t.GetComponent<TerrainCollider>().terrainData);

            var g = Terr(t, ("action", "get"));
            AssertOk(g);
            Assert.AreEqual(65, g["heightmapResolution"]);
            Assert.AreEqual(0.0, (double)((Dictionary<string, object>)g["heights"])["max"]);
            Assert.AreEqual(true, g["hasCollider"]);

            // Default target: the only terrain in the scene.
            AssertOk(Exec("manage_terrain", ("action", "get")));
        }

        [Test]
        public void Create_SnapsResolutions_AndRefusesExistingPathWithoutOverwrite()
        {
            var r = Exec("manage_terrain", ("action", "create"), ("name", "Snap"), ("heightmapResolution", 100L), ("alphamapResolution", 100L), ("dataPath", $"{WorldRoot}/Snap.asset"));
            AssertOk(r);
            _objects.Add(GameObject.Find("Snap"));
            Assert.AreEqual(129, r["heightmapResolution"]);
            Assert.AreEqual(128, r["alphamapResolution"]);

            var again = Exec("manage_terrain", ("action", "create"), ("name", "Snap2"), ("dataPath", $"{WorldRoot}/Snap.asset"));
            AssertError(again, ToolErrorCodes.InvalidArgs);
            var noConfirm = Exec("manage_terrain", ("action", "create"), ("name", "Snap2"), ("dataPath", $"{WorldRoot}/Snap.asset"), ("overwrite", true));
            AssertError(noConfirm, ToolErrorCodes.ConfirmRequired);
            Assert.IsNull(GameObject.Find("Snap2"));
        }

        // ── height ops ────────────────────────────────────────────────

        [Test]
        public void Flat_SetsRegionOnly_AndDryRunChangesNothing()
        {
            var t = MakeTerrain();
            var dry = Terr(t, ("action", "set_heights"), ("mode", "flat"), ("height", 10.0), ("region", D(("x", 0.0), ("z", 0.0), ("width", 50.0), ("depth", 50.0))), ("dryRun", true));
            AssertOk(dry);
            Assert.AreEqual(true, dry["dryRun"]);
            Assert.Greater((int)dry["changedSamples"], 0);
            Assert.AreEqual(0f, H(t, 25, 25), 1e-4f);

            var r = Terr(t, ("action", "set_heights"), ("mode", "flat"), ("height", 10.0), ("region", D(("x", 0.0), ("z", 0.0), ("width", 50.0), ("depth", 50.0))));
            AssertOk(r);
            Assert.AreEqual(10f, H(t, 25, 25), 0.01f);
            Assert.AreEqual(10f, H(t, 0, 0), 0.01f);
            Assert.AreEqual(0f, H(t, 75, 75), 1e-4f);
            Assert.AreEqual(0f, H(t, 25, 80), 1e-4f);
            Assert.AreEqual(10.0, (double)((Dictionary<string, object>)r["after"])["max"], 0.01);
            Assert.AreEqual(0.0, (double)((Dictionary<string, object>)r["before"])["max"], 1e-6);
        }

        [Test]
        public void RaiseLower_CircleWithFalloff()
        {
            var t = MakeTerrain();
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "raise"), ("amount", 8.0), ("circle", D(("center", L(50.0, 50.0)), ("radius", 20.0))), ("falloff", 0.5)));
            Assert.AreEqual(8f, H(t, 50, 50), 0.01f, "core at full strength");
            Assert.AreEqual(8f, H(t, 55, 50), 0.01f, "inside the inner half");
            var edge = H(t, 50 + 17.5f, 50);
            Assert.Greater(edge, 0f);
            Assert.Less(edge, 8f, "falloff band is between 0 and full");
            Assert.AreEqual(0f, H(t, 50 + 25f, 50), 1e-4f, "outside the radius");

            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "lower"), ("amount", 3.0), ("circle", D(("center", L(50.0, 50.0)), ("radius", 20.0)))));
            Assert.AreEqual(5f, H(t, 50, 50), 0.01f);
            // Lower never goes below the terrain base.
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "lower"), ("amount", 100.0)));
            Assert.AreEqual(0f, H(t, 50, 50), 1e-4f);
        }

        [Test]
        public void Noise_IsDeterministicPerSeed()
        {
            var a = MakeTerrain("NA");
            var b = MakeTerrain("NB", new Vector3(200, 0, 0));
            var c = MakeTerrain("NC", new Vector3(400, 0, 0));
            foreach (var (t, seed) in new[] { (a, 7L), (b, 7L), (c, 8L) })
            {
                var r = Terr(t, ("action", "set_heights"), ("mode", "noise"), ("seed", seed), ("amplitude", 20.0), ("scale", 25.0), ("octaves", 3L));
                AssertOk(r);
                var after = (Dictionary<string, object>)r["after"];
                Assert.Greater((double)after["max"], 1.0);
                Assert.LessOrEqual((double)after["max"], 20.0 + 1e-3);
            }
            var ha = a.terrainData.GetHeights(0, 0, 65, 65);
            var hb = b.terrainData.GetHeights(0, 0, 65, 65);
            var hc = c.terrainData.GetHeights(0, 0, 65, 65);
            Assert.IsTrue(ha.Cast<float>().SequenceEqual(hb.Cast<float>()), "same seed → identical heights (position independent)");
            Assert.IsFalse(ha.Cast<float>().SequenceEqual(hc.Cast<float>()), "different seed → different heights");
        }

        [Test]
        public void Smooth_ReducesASpike()
        {
            var t = MakeTerrain();
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "raise"), ("amount", 20.0), ("circle", D(("center", L(50.0, 50.0)), ("radius", 3.0)))));
            var before = H(t, 50, 50);
            var r = Terr(t, ("action", "set_heights"), ("mode", "smooth"), ("kernel", 2L), ("iterations", 2L), ("circle", D(("center", L(50.0, 50.0)), ("radius", 15.0))));
            AssertOk(r);
            Assert.Less(H(t, 50, 50), before * 0.8f);
            Assert.Greater(H(t, 50 + 6, 50), 0f, "mass spreads to the neighbours");
        }

        [Test]
        public void Ramp_InterpolatesAlongAxis()
        {
            var t = MakeTerrain();
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "ramp"), ("heightFrom", 0.0), ("heightTo", 20.0), ("axis", "x")));
            Assert.AreEqual(0f, H(t, 0, 50), 0.05f);
            Assert.AreEqual(10f, H(t, 50, 50), 0.05f);
            Assert.AreEqual(20f, H(t, 100, 50), 0.05f);
            Assert.AreEqual(H(t, 50, 10), H(t, 50, 90), 1e-3f, "constant across z");
            AssertError(Terr(t, ("action", "set_heights"), ("mode", "ramp"), ("circle", D(("center", L(50.0, 50.0)), ("radius", 5.0)))), ToolErrorCodes.InvalidArgs);
        }

        [Test]
        public void Crater_BowlAndRim()
        {
            var t = MakeTerrain();
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "flat"), ("height", 20.0)));
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "crater"), ("circle", D(("center", L(50.0, 50.0)), ("radius", 25.0))), ("depth", 8.0), ("rimHeight", 3.0)));
            Assert.AreEqual(12f, H(t, 50, 50), 0.1f, "bowl floor = base - depth");
            Assert.Greater(H(t, 50 + 22.5f, 50), 20f, "rim stands above the plain");
            Assert.AreEqual(20f, H(t, 50 + 40f, 50), 1e-3f, "unaffected beyond the rim");
            AssertError(Terr(t, ("action", "set_heights"), ("mode", "crater")), ToolErrorCodes.InvalidArgs);
        }

        [Test]
        public void Plateau_OnlyRaises()
        {
            var t = MakeTerrain();
            var r = Terr(t, ("action", "set_heights"), ("mode", "plateau"), ("height", 15.0), ("circle", D(("center", L(50.0, 50.0)), ("radius", 20.0))));
            AssertOk(r);
            Assert.AreEqual(15f, H(t, 50, 50), 0.01f);
            Assert.AreEqual(0f, H(t, 80, 80), 1e-4f);

            var t2 = MakeTerrain(null, new Vector3(200, 0, 0));
            AssertOk(Terr(t2, ("action", "set_heights"), ("mode", "flat"), ("height", 30.0)));
            var r2 = Terr(t2, ("action", "set_heights"), ("mode", "plateau"), ("height", 15.0), ("circle", D(("center", L(250.0, 50.0)), ("radius", 20.0))));
            AssertOk(r2);
            Assert.AreEqual(0, r2["changedSamples"], "a plateau below the ground changes nothing");
        }

        [Test]
        public void SetHeights_IsOneUndoStep()
        {
            var t = MakeTerrain();
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "flat"), ("height", 10.0)));
            Assert.AreEqual(10f, H(t, 50, 50), 0.01f);
            Undo.PerformUndo();
            Assert.AreEqual(0f, H(t, 50, 50), 1e-4f);
            Undo.PerformRedo();
            Assert.AreEqual(10f, H(t, 50, 50), 0.01f);
        }

        [Test]
        public void SetHeights_BadArgs()
        {
            var t = MakeTerrain();
            AssertError(Terr(t, ("action", "set_heights")), ToolErrorCodes.InvalidArgs);
            AssertError(Terr(t, ("action", "set_heights"), ("mode", "flat"), ("region", D(("x", 500.0), ("z", 500.0), ("width", 10.0), ("depth", 10.0)))), ToolErrorCodes.InvalidArgs);
            AssertError(Terr(t, ("action", "set_heights"), ("mode", "flat"), ("circle", D(("center", L(1.0, 1.0)), ("radius", 1.0))), ("region", L(0.0, 0.0, 1.0, 1.0))), ToolErrorCodes.InvalidArgs);
        }

        // ── heightmap I/O ─────────────────────────────────────────────

        [Test]
        public void HeightmapRoundTrip_RawAndPng()
        {
            var t = MakeTerrain();
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "noise"), ("seed", 3L), ("amplitude", 30.0), ("scale", 30.0)));
            var original = t.terrainData.GetHeights(0, 0, 65, 65);

            foreach (var ext in new[] { "raw", "png" })
            {
                var path = $"{WorldRoot}/h.{ext}";
                var ex = Terr(t, ("action", "export_heightmap"), ("path", path));
                AssertOk(ex);
                Assert.IsTrue(File.Exists(path), ext);
                AssertError(Terr(t, ("action", "export_heightmap"), ("path", path)), ToolErrorCodes.InvalidArgs);

                AssertOk(Terr(t, ("action", "set_heights"), ("mode", "flat"), ("height", 0.0)));
                var im = Terr(t, ("action", "import_heightmap"), ("path", path));
                AssertOk(im);
                Assert.AreEqual(false, im["resampled"]);
                var back = t.terrainData.GetHeights(0, 0, 65, 65);
                var maxErr = 0f;
                for (var y = 0; y < 65; y++) for (var x = 0; x < 65; x++) maxErr = Mathf.Max(maxErr, Mathf.Abs(back[y, x] - original[y, x]));
                Assert.Less(maxErr, 2.5f / 65535f, $"{ext}: 16-bit round trip");
            }
        }

        [Test]
        public void ImportHeightmap_ResamplesOtherSizes()
        {
            var t = MakeTerrain();
            var src = new float[33, 33];
            for (var y = 0; y < 33; y++) for (var x = 0; x < 33; x++) src[y, x] = x / 32f;
            var path = $"{WorldRoot}/ramp.raw";
            File.WriteAllBytes(path, TerrainOps.EncodeRaw(src, 16, false));
            var r = Terr(t, ("action", "import_heightmap"), ("path", path));
            AssertOk(r);
            Assert.AreEqual(true, r["resampled"]);
            Assert.AreEqual(25f, H(t, 50, 50), 0.05f, "half way up a 0..50 m ramp");
        }

        [Test]
        public void SampleHeight_ReportsHeightSteepnessAndOutside()
        {
            var t = MakeTerrain(null, new Vector3(10, 5, 10));
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "ramp"), ("heightFrom", 0.0), ("heightTo", 50.0)));
            var r = Terr(t, ("action", "sample_height"), ("points", L(L(60.0, 60.0), D(("x", 500.0), ("z", 0.0)))));
            AssertOk(r);
            var samples = ((List<object>)r["samples"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual(5.0 + 25.0, (double)samples[0]["height"], 0.1, "world y includes the terrain position");
            Assert.AreEqual(26.57, (double)samples[0]["steepness"], 0.5, "atan(50/100)");
            Assert.AreEqual(true, samples[1]["outside"]);
        }

        // ── layers / painting ─────────────────────────────────────────

        private (string grass, string rock) AddTwoLayers(Terrain t)
        {
            var grass = MakeTexture("grass", Color.green);
            var rock = MakeTexture("rock", Color.gray);
            var a = Terr(t, ("action", "add_layer"), ("texture", grass), ("tileSize", 10.0));
            AssertOk(a);
            Assert.AreEqual(0, a["index"]);
            var b = Terr(t, ("action", "add_layer"), ("texture", rock), ("tileSize", L(5.0, 5.0)));
            AssertOk(b);
            Assert.AreEqual(1, b["index"]);
            return (grass, rock);
        }

        [Test]
        public void AddLayer_CreatesTerrainLayerAssets_FirstLayerCoversAll()
        {
            var t = MakeTerrain();
            AddTwoLayers(t);
            var td = t.terrainData;
            Assert.AreEqual(2, td.terrainLayers.Length);
            Assert.IsTrue(AssetDatabase.GetAssetPath(td.terrainLayers[0]).EndsWith(".terrainlayer"));
            Assert.AreEqual(new Vector2(10, 10), td.terrainLayers[0].tileSize);
            var cov = TerrainOps.Coverage(td.GetAlphamaps(0, 0, 64, 64));
            Assert.AreEqual(1f, cov[0], 1e-4f);
            Assert.AreEqual(0f, cov[1], 1e-4f);
            AssertError(Terr(t, ("action", "add_layer"), ("layer", AssetDatabase.GetAssetPath(td.terrainLayers[0]))), ToolErrorCodes.InvalidArgs);
        }

        [Test]
        public void PaintLayer_ChangesAlphamapsInRegionOnly()
        {
            var t = MakeTerrain();
            AddTwoLayers(t);
            var td = t.terrainData;
            var before = td.GetAlphamaps(0, 0, 64, 64);
            var r = Terr(t, ("action", "paint_layer"), ("layer", 1L), ("region", D(("x", 0.0), ("z", 0.0), ("width", 25.0), ("depth", 25.0))));
            AssertOk(r);
            Assert.Greater((int)r["texelsChanged"], 0);
            var after = td.GetAlphamaps(0, 0, 64, 64);
            for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
            {
                var u = TerrainOps.SplatTexelCoord(x, 64); var v = TerrainOps.SplatTexelCoord(y, 64);
                var inside = u <= 0.25f && v <= 0.25f;
                if (inside)
                {
                    Assert.AreEqual(1f, after[y, x, 1], 1e-4f, $"inside texel {x},{y}");
                    Assert.AreEqual(0f, after[y, x, 0], 1e-4f);
                }
                else if (u > 0.27f || v > 0.27f)
                {
                    Assert.AreEqual(before[y, x, 0], after[y, x, 0], $"outside texel {x},{y} untouched");
                    Assert.AreEqual(before[y, x, 1], after[y, x, 1]);
                }
                Assert.AreEqual(1f, after[y, x, 0] + after[y, x, 1], 1e-4f, "weights stay normalized");
            }
            Undo.PerformUndo();
            Assert.AreEqual(0f, TerrainOps.Coverage(td.GetAlphamaps(0, 0, 64, 64))[1], 1e-4f, "one Undo step reverts the paint");

            AssertError(Terr(t, ("action", "paint_layer"), ("layer", "nope")), ToolErrorCodes.ObjectNotFound);
        }

        [Test]
        public void PaintByRule_PaintsSteepSlopesOnly()
        {
            var t = MakeTerrain();
            AddTwoLayers(t);
            // West half flat, east half a steep ramp (0 → 50 m over 25 m ≈ 63°).
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "ramp"), ("heightFrom", 0.0), ("heightTo", 50.0), ("region", D(("x", 75.0), ("z", 0.0), ("width", 25.0), ("depth", 100.0)))));
            var r = Terr(t, ("action", "paint_by_rule"), ("layer", "rock"), ("slopeRange", L(35.0, null)), ("slopeBlend", 0.0));
            AssertOk(r);
            var td = t.terrainData;
            var maps = td.GetAlphamaps(0, 0, 64, 64);
            for (var y = 0; y < 64; y += 3)
            for (var x = 0; x < 64; x += 3)
            {
                var u = TerrainOps.SplatTexelCoord(x, 64); var v = TerrainOps.SplatTexelCoord(y, 64);
                var steep = td.GetSteepness(u, v);
                if (steep >= 35f) Assert.AreEqual(1f, maps[y, x, 1], 1e-3f, $"steep texel {x},{y} ({steep}°)");
                else Assert.AreEqual(0f, maps[y, x, 1], 1e-3f, $"flat texel {x},{y} ({steep}°)");
            }
            var cov = (Dictionary<string, object>)r["coverageAfter"];
            Assert.Greater((double)cov.Values.Last(), 0.1);

            AssertError(Terr(t, ("action", "paint_by_rule"), ("layer", 1L)), ToolErrorCodes.InvalidArgs);
        }

        [Test]
        public void RemoveLayer_KeepsOtherPaintNormalized()
        {
            var t = MakeTerrain();
            AddTwoLayers(t);
            AssertOk(Terr(t, ("action", "paint_layer"), ("layer", 1L), ("opacity", 0.5)));
            var r = Terr(t, ("action", "remove_layer"), ("layer", 0L));
            AssertOk(r);
            var td = t.terrainData;
            Assert.AreEqual(1, td.terrainLayers.Length);
            Assert.AreEqual(1f, TerrainOps.Coverage(td.GetAlphamaps(0, 0, 64, 64))[0], 1e-3f);
        }

        // ── trees ─────────────────────────────────────────────────────

        [Test]
        public void PlaceTrees_CountRegionSeedAndLimits()
        {
            var prefab = MakeTreePrefab();
            var t = MakeTerrain("TA");
            var proto = Terr(t, ("action", "add_tree_prototype"), ("prefab", prefab));
            AssertOk(proto);
            Assert.AreEqual(0, proto["index"]);
            Assert.AreEqual(false, Terr(t, ("action", "add_tree_prototype"), ("prefab", prefab))["added"], "idempotent");

            var r = Terr(t, ("action", "place_trees"), ("prototype", 0L), ("count", 40L), ("seed", 5L), ("region", D(("x", 10.0), ("z", 10.0), ("width", 30.0), ("depth", 30.0))), ("minScale", 0.5), ("maxScale", 2.0));
            AssertOk(r);
            Assert.AreEqual(40, r["placed"]);
            var trees = t.terrainData.treeInstances;
            Assert.AreEqual(40, trees.Length);
            foreach (var tr in trees)
            {
                Assert.That(tr.position.x, Is.InRange(0.1f - 1e-4f, 0.4f + 1e-4f));
                Assert.That(tr.position.z, Is.InRange(0.1f - 1e-4f, 0.4f + 1e-4f));
                Assert.That(tr.widthScale, Is.InRange(0.5f, 2.0f));
            }

            // Same seed on a fresh terrain → identical placement.
            var t2 = MakeTerrain("TB", new Vector3(200, 0, 0));
            AssertOk(Terr(t2, ("action", "add_tree_prototype"), ("prefab", prefab)));
            AssertOk(Terr(t2, ("action", "place_trees"), ("prototype", prefab), ("count", 40L), ("seed", 5L), ("region", D(("x", 210.0), ("z", 10.0), ("width", 30.0), ("depth", 30.0))), ("minScale", 0.5), ("maxScale", 2.0)));
            var trees2 = t2.terrainData.treeInstances;
            for (var i = 0; i < 40; i++)
            {
                Assert.AreEqual(trees[i].position.x, trees2[i].position.x, 1e-6f);
                Assert.AreEqual(trees[i].position.z, trees2[i].position.z, 1e-6f);
                Assert.AreEqual(trees[i].widthScale, trees2[i].widthScale, 1e-6f);
            }

            // clear_trees removes only inside the circle.
            var c = Terr(t, ("action", "clear_trees"), ("circle", D(("center", L(25.0, 25.0)), ("radius", 8.0))));
            AssertOk(c);
            var removed = (int)c["removed"];
            Assert.Greater(removed, 0);
            Assert.AreEqual(40 - removed, t.terrainData.treeInstances.Length);
            foreach (var tr in t.terrainData.treeInstances)
                Assert.Greater(new Vector2(tr.position.x * 100 - 25, tr.position.z * 100 - 25).magnitude, 8f - 1e-3f);
        }

        [Test]
        public void PlaceTrees_RespectsSlopeHeightAndSpacing()
        {
            var prefab = MakeTreePrefab();
            var t = MakeTerrain();
            AssertOk(Terr(t, ("action", "add_tree_prototype"), ("prefab", prefab)));
            // East half: steep ramp; west half flat.
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "ramp"), ("heightFrom", 0.0), ("heightTo", 50.0), ("region", D(("x", 50.0), ("z", 0.0), ("width", 50.0), ("depth", 100.0)))));
            var r = Terr(t, ("action", "place_trees"), ("count", 60L), ("seed", 11L), ("slopeRange", L(null, 10.0)), ("minDistance", 4.0));
            AssertOk(r);
            var trees = t.terrainData.treeInstances;
            Assert.AreEqual((int)r["placed"], trees.Length);
            Assert.Greater(trees.Length, 20);
            Assert.Greater((int)((Dictionary<string, object>)r["rejected"])["slope"], 0);
            foreach (var tr in trees)
                Assert.LessOrEqual(t.terrainData.GetSteepness(tr.position.x, tr.position.z), 10f + 1e-3f);
            for (var i = 0; i < trees.Length; i++)
            for (var j = i + 1; j < trees.Length; j++)
            {
                var d = new Vector2((trees[i].position.x - trees[j].position.x) * 100, (trees[i].position.z - trees[j].position.z) * 100).magnitude;
                Assert.GreaterOrEqual(d, 4f - 1e-3f);
            }

            var high = Terr(t, ("action", "place_trees"), ("count", 10L), ("seed", 2L), ("heightRange", L(30.0, null)));
            AssertOk(high);
            foreach (var tr in t.terrainData.treeInstances.Skip(trees.Length))
                Assert.GreaterOrEqual(t.terrainData.GetInterpolatedHeight(tr.position.x, tr.position.z), 30f - 1e-2f);

            AssertError(Terr(t, ("action", "add_tree_prototype"), ("prefab", MakeTexture("notree", Color.red))), ToolErrorCodes.ObjectNotFound);
        }

        // ── details ───────────────────────────────────────────────────

        [Test]
        public void Details_PaintAndEraseInsideArea()
        {
            var t = MakeTerrain();
            var grass = MakeTexture("blades", Color.green);
            var a = Terr(t, ("action", "add_detail"), ("texture", grass), ("healthyColor", "#33AA33"));
            AssertOk(a);
            var r = Terr(t, ("action", "paint_details"), ("detail", 0L), ("circle", D(("center", L(50.0, 50.0)), ("radius", 20.0))));
            AssertOk(r);
            Assert.Greater((int)r["cellsChanged"], 0);
            var td = t.terrainData;
            var layer = td.GetDetailLayer(0, 0, td.detailWidth, td.detailHeight, 0);
            var res = td.detailResolution;
            for (var y = 0; y < res; y++)
            for (var x = 0; x < res; x++)
            {
                var d = new Vector2((x + 0.5f) / res * 100 - 50, (y + 0.5f) / res * 100 - 50).magnitude;
                if (d > 20.5f) Assert.AreEqual(0, layer[y, x], $"outside cell {x},{y}");
                else if (d < 19f) Assert.Greater(layer[y, x], 0, $"inside cell {x},{y}");
            }
            var e = Terr(t, ("action", "paint_details"), ("detail", 0L), ("erase", true));
            AssertOk(e);
            Assert.AreEqual(0, e["paintedCellsAfter"]);
        }

        // ── pure math ─────────────────────────────────────────────────

        [Test]
        public void TerrainOps_FalloffRangeMaskAndCrater()
        {
            Assert.AreEqual(1f, TerrainOps.FalloffWeight(0.3f, 0.5f));
            Assert.AreEqual(0f, TerrainOps.FalloffWeight(1.01f, 0.5f));
            Assert.AreEqual(0.5f, TerrainOps.FalloffWeight(0.75f, 0.5f), 1e-4f);
            Assert.AreEqual(1f, TerrainOps.FalloffWeight(1f, 0f));

            Assert.AreEqual(1f, TerrainOps.RangeMask(40, 30, 50, 5));
            Assert.AreEqual(0f, TerrainOps.RangeMask(20, 30, null, 5));
            Assert.AreEqual(0.5f, TerrainOps.RangeMask(27.5f, 30, null, 5), 1e-4f);
            Assert.AreEqual(0f, TerrainOps.RangeMask(29.9f, 30, null, 0));

            Assert.AreEqual(-10f, TerrainOps.CraterOffset(0, 10, 0), 1e-4f);
            Assert.Greater(TerrainOps.CraterOffset(0.9f, 10, 3), 0f);
            Assert.AreEqual(0f, TerrainOps.CraterOffset(1.4f, 10, 3));
        }

        [Test]
        public void TerrainOps_FbmDeterministicInUnitRange()
        {
            var o1 = TerrainOps.NoiseOffsets(42, 4);
            var o2 = TerrainOps.NoiseOffsets(42, 4);
            for (var i = 0; i < 50; i++)
            {
                var a = TerrainOps.Fbm(i * 0.37f, i * 0.11f, o1, 0.5f, 2f);
                Assert.AreEqual(a, TerrainOps.Fbm(i * 0.37f, i * 0.11f, o2, 0.5f, 2f));
                Assert.That(a, Is.InRange(0f, 1f));
            }
        }

        [Test]
        public void TerrainOps_RawCodecAndResample()
        {
            var h = new float[3, 3] { { 0, 0.5f, 1 }, { 0.25f, 0.75f, 0.1f }, { 1, 1, 0 } };
            foreach (var flip in new[] { false, true })
            {
                var back = TerrainOps.DecodeRaw(TerrainOps.EncodeRaw(h, 16, flip), 16, 0, flip, out var err);
                Assert.IsNull(err);
                for (var y = 0; y < 3; y++) for (var x = 0; x < 3; x++) Assert.AreEqual(h[y, x], back[y, x], 1f / 65535f);
            }
            Assert.IsNull(TerrainOps.DecodeRaw(new byte[10], 16, 0, false, out var bad));
            Assert.IsNotNull(bad);
            // 16-bit PNG: exact round trip, and a valid PNG for Unity's own decoder.
            var png = TerrainOps.EncodePng16(h);
            var decoded = TerrainOps.DecodePng16(png, out var pngErr);
            Assert.IsNull(pngErr);
            for (var y = 0; y < 3; y++) for (var x = 0; x < 3; x++) Assert.AreEqual(h[y, x], decoded[y, x], 1f / 65535f);
            var tex = new Texture2D(2, 2);
            Assert.IsTrue(ImageConversion.LoadImage(tex, png));
            Assert.AreEqual(3, tex.width);
            Assert.AreEqual(1f, tex.GetPixel(0, 2).r, 0.01f, "image row 0 (top) is the max-z row");
            Object.DestroyImmediate(tex);
            Assert.IsNull(TerrainOps.DecodePng16(new byte[40], out var notPng));
            Assert.IsNotNull(notPng);

            var same = TerrainOps.Resample(h, 3);
            Assert.AreEqual(h[1, 1], same[1, 1]);
            var up = TerrainOps.Resample(h, 5);
            Assert.AreEqual((h[0, 0] + h[0, 1]) / 2f, up[0, 1], 1e-5f);
        }

        [Test]
        public void TerrainOps_PaintTexelKeepsSumOne()
        {
            var maps = new float[1, 1, 3];
            maps[0, 0, 0] = 0.6f; maps[0, 0, 1] = 0.4f;
            TerrainOps.PaintTexel(maps, 0, 0, 2, 0.5f);
            Assert.AreEqual(0.5f, maps[0, 0, 2], 1e-5f);
            Assert.AreEqual(1f, maps[0, 0, 0] + maps[0, 0, 1] + maps[0, 0, 2], 1e-5f);
            Assert.AreEqual(0.3f, maps[0, 0, 0], 1e-5f, "others scale proportionally");
        }

        [Test]
        public void TerrainOps_ParseAreaWorldAndNormalized()
        {
            var pos = new Vector3(100, 0, 200);
            var size = new Vector3(50, 10, 100);
            var a = TerrainOps.ParseArea(D(("circle", D(("center", L(125.0, 250.0)), ("radius", 5.0)))), pos, size, 0, out var e1);
            Assert.IsNull(e1);
            Assert.AreEqual(0.5f, a.Cu, 1e-6f);
            Assert.AreEqual(0.5f, a.Cv, 1e-6f);
            Assert.AreEqual(0.1f, a.Ru, 1e-6f);
            Assert.AreEqual(0.05f, a.Rv, 1e-6f);
            var n = TerrainOps.ParseArea(D(("region", D(("x", 0.25), ("z", 0.5), ("width", 0.5), ("depth", 0.25))), ("space", "normalized")), pos, size, 0, out var e2);
            Assert.IsNull(e2);
            Assert.AreEqual(0.75f, n.MaxU, 1e-6f);
            Assert.AreEqual(1f, n.Weight(0.5f, 0.6f));
            Assert.AreEqual(0f, n.Weight(0.1f, 0.6f));
            Assert.IsNull(TerrainOps.ParseArea(D(("space", "pixels")), pos, size, 0, out _));
            Assert.IsNull(TerrainOps.ParseArea(D(("circle", D(("radius", 3.0)))), pos, size, 0, out _));
        }

        // ── review / QA regressions ───────────────────────────────────

        [Test]
        public void ParseArea_AreaAlias_AndMalformedAreaIsAnError()
        {
            var pos = Vector3.zero;
            var size = new Vector3(100, 10, 100);
            var circle = TerrainOps.ParseArea(D(("area", D(("center", L(50.0, 50.0)), ("radius", 10.0)))), pos, size, 0, out var e1);
            Assert.IsNull(e1);
            Assert.IsTrue(circle.IsCircle);
            Assert.AreEqual(0.1f, circle.Ru, 1e-6f);
            var rect = TerrainOps.ParseArea(D(("area", L(10.0, 20.0, 30.0, 40.0))), pos, size, 0, out var e2);
            Assert.IsNull(e2);
            Assert.IsFalse(rect.IsCircle || rect.Whole);
            Assert.AreEqual(0.4f, rect.MaxU, 1e-6f);
            Assert.IsTrue(TerrainOps.ParseArea(D(("area", "all")), pos, size, 0, out _).Whole);
            // Never a silent fall-back to the whole terrain:
            Assert.IsNull(TerrainOps.ParseArea(D(("area", "north")), pos, size, 0, out var e3));
            StringAssert.Contains("area", e3);
            Assert.IsNull(TerrainOps.ParseArea(D(("area", 5.0)), pos, size, 0, out _));
            Assert.IsNull(TerrainOps.ParseArea(D(("area", D(("center", L(1.0, 1.0)), ("radius", 1.0))), ("circle", D(("center", L(1.0, 1.0)), ("radius", 1.0)))), pos, size, 0, out _));
            Assert.IsNull(TerrainOps.ParseArea(D(("center", L(1.0, 1.0)), ("radius", 1.0)), pos, size, 0, out var e4), "top-level center/radius is a mistake, not the whole terrain");
            StringAssert.Contains("circle", e4);
        }

        [Test]
        public void ClearTrees_Area_ClearsOnlyInside_UnknownAreaRefused()
        {
            var prefab = MakeTreePrefab();
            var t = MakeTerrain();
            AssertOk(Terr(t, ("action", "add_tree_prototype"), ("prefab", prefab)));
            AssertOk(Terr(t, ("action", "place_trees"), ("prototype", 0L), ("count", 60L), ("seed", 3L)));
            var total = t.terrainData.treeInstances.Length;
            Assert.AreEqual(60, total);

            var bad = Terr(t, ("action", "clear_trees"), ("area", "west half"));
            AssertError(bad, ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(total, t.terrainData.treeInstances.Length, "a malformed area clears nothing");

            var inside = t.terrainData.treeInstances.Count(tr => Vector2.Distance(new Vector2(tr.position.x, tr.position.z), new Vector2(0.5f, 0.5f)) <= 0.2f);
            var r = Terr(t, ("action", "clear_trees"), ("area", D(("center", L(50.0, 50.0)), ("radius", 20.0))));
            AssertOk(r);
            Assert.AreEqual(inside, (int)r["removed"]);
            Assert.AreEqual(total - inside, t.terrainData.treeInstances.Length, "trees outside the area stay");
            Assert.AreEqual("circle", ((Dictionary<string, object>)r["area"])["shape"]);
        }

        [Test]
        public void PaintLayer_TexelsSitOnTheTerrainGrid()
        {
            // Splat texel k is drawn at k/(res-1): a circle centered on the terrain center
            // (u = 0.5 → between texels 31 and 32 of 64) must paint symmetrically.
            Assert.AreEqual(0f, TerrainOps.SplatTexelCoord(0, 64));
            Assert.AreEqual(1f, TerrainOps.SplatTexelCoord(63, 64));
            Assert.AreEqual(63, TerrainOps.SplatTexelIndex(1f, 64));
            Assert.AreEqual(0, TerrainOps.SplatTexelIndex(0f, 64));
            var t = MakeTerrain();
            AddTwoLayers(t);
            AssertOk(Terr(t, ("action", "paint_layer"), ("layer", 1L), ("circle", D(("center", L(50.0, 50.0)), ("radius", 20.0))), ("falloff", 0.0)));
            var maps = t.terrainData.GetAlphamaps(0, 0, 64, 64);
            for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
            {
                Assert.AreEqual(maps[y, x, 1], maps[y, 63 - x, 1], 1e-5f, $"mirror in x at {x},{y}");
                Assert.AreEqual(maps[y, x, 1], maps[63 - y, x, 1], 1e-5f, $"mirror in z at {x},{y}");
            }
            // Corner texels are exactly the terrain corners: (0,0) is outside, the texel
            // nearest the center inside.
            Assert.AreEqual(0f, maps[0, 0, 1], 1e-5f);
            Assert.AreEqual(1f, maps[32, 32, 1], 1e-5f);
        }

        [Test]
        public void ExportHeightmap_FormatMustMatchTheExtension()
        {
            Assert.IsTrue(TerrainTools.TryExportFormat("raw", "Heights/a", out var f1, out var p1, out _));
            Assert.AreEqual("raw", f1);
            Assert.AreEqual("Heights/a.raw", p1, "an extension-less path gets the format's extension");
            Assert.IsTrue(TerrainTools.TryExportFormat(null, "Heights/a.png", out var f2, out _, out _));
            Assert.AreEqual("png", f2);
            Assert.IsTrue(TerrainTools.TryExportFormat(null, "Heights/a", out var f3, out var p3, out _));
            Assert.AreEqual("png", f3);
            Assert.AreEqual("Heights/a.png", p3);
            Assert.IsFalse(TerrainTools.TryExportFormat("raw", "Heights/a.png", out _, out _, out var e1), "raw bytes in a .png file");
            StringAssert.Contains("contradicts", e1);
            Assert.IsFalse(TerrainTools.TryExportFormat("png", "Heights/a.r16", out _, out _, out _));
            Assert.IsFalse(TerrainTools.TryExportFormat(null, "Heights/a.jpg", out _, out _, out _));

            var t = MakeTerrain();
            AssertError(Terr(t, ("action", "export_heightmap"), ("path", $"{WorldRoot}/H.png"), ("format", "raw")), ToolErrorCodes.InvalidArgs);
            Assert.IsFalse(File.Exists($"{WorldRoot}/H.png"));
            var ok = Terr(t, ("action", "export_heightmap"), ("path", $"{WorldRoot}/H"), ("format", "raw"));
            AssertOk(ok);
            Assert.AreEqual($"{WorldRoot}/H.raw", ok["path"]);
            Assert.IsTrue(File.Exists($"{WorldRoot}/H.raw"));
        }

        [Test]
        public void Flat_WithoutHeight_LevelsToTheAreaMean_NotZero()
        {
            var t = MakeTerrain();
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "flat"), ("height", 20.0)));
            AssertOk(Terr(t, ("action", "set_heights"), ("mode", "raise"), ("amount", 10.0), ("region", D(("x", 0.0), ("z", 0.0), ("width", 50.0), ("depth", 100.0)))));
            var r = Terr(t, ("action", "set_heights"), ("mode", "flat"), ("region", D(("x", 40.0), ("z", 40.0), ("width", 20.0), ("depth", 20.0))));
            AssertOk(r);
            Assert.IsTrue(r.ContainsKey("heightDefaulted"), MiniJSON.Serialize(r));
            var level = (double)r["height"];
            Assert.That(level, Is.InRange(20.0, 30.0), "the mean of a 20 m / 30 m area");
            Assert.AreEqual(level, H(t, 50f, 50f), 0.05, "flattened to the mean, not to the terrain base");
            AssertError(Terr(t, ("action", "set_heights"), ("mode", "flat"), ("height", "high")), ToolErrorCodes.InvalidArgs);
        }

        [Test]
        public void AddLayer_ExistingLayerTileSize_IsInTheSameUndoStep()
        {
            var t = MakeTerrain();
            var (grass, _) = AddTwoLayers(t);
            var td = t.terrainData;
            var layerAsset = td.terrainLayers[0];
            var layerPath = AssetDatabase.GetAssetPath(layerAsset);
            AssertOk(Terr(t, ("action", "remove_layer"), ("layer", 0L)));
            Assert.AreEqual(1, td.terrainLayers.Length);
            var tileBefore = layerAsset.tileSize;
            Undo.IncrementCurrentGroup();
            AssertOk(Terr(t, ("action", "add_layer"), ("layer", layerPath), ("tileSize", 33.0)));
            Assert.AreEqual(2, td.terrainLayers.Length);
            Assert.AreEqual(new Vector2(33, 33), layerAsset.tileSize);
            Undo.PerformUndo();
            Assert.AreEqual(1, td.terrainLayers.Length, "one Ctrl+Z removes the layer…");
            Assert.AreEqual(tileBefore, layerAsset.tileSize, "…and restores its tile size");
            Assert.IsNotNull(grass);
        }
    }
}

#endif
