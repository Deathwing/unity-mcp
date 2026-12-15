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
    public sealed class SplineRoadTests
    {
        string name, folder;
        [SetUp] public void Setup() => name = "Road" + Guid.NewGuid().ToString("N");

        [TearDown]
        public void Clean()
        {
            var root = GameObject.Find(name);
            if (root) Object.DestroyImmediate(root);
            if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
        }

        static Map K(float x, float y, float z, float bank = 0) => D(("position", L(x, y, z)), ("bank", bank));

        Map Request() => D(("recipe", "road"), ("name", name), ("width", 6), ("spline", D(
            ("knots", L(K(0,0,0), K(4,2,22,-5), K(6,4,44), K(3,6,66,6), K(-1,8,88,5), K(-3,9,110))),
            ("samples", 16), ("railSpacing", 4), ("includePath", true))));

        static Map Run(Map args) => (Map)ToolRegistry.Execute("level_builder", args);

        static Map Apply(Map args)
        {
            var preview = Run(args);
            AssertOk(preview);
            var result = Run(new Map(args) { ["action"] = "apply", ["expectedPlanHash"] = preview["planHash"] });
            AssertOk(result);
            Assert.AreEqual(preview["planHash"], result["planHash"]);
            return result;
        }

        static Map Edit(Map built) => D(("rootId", built["rootId"]), ("recipe", "road"),
            ("spline", D(("edit", D(("index", 1), ("position", L(1,2.4,22)), ("bank", -8))))));

        [Test]
        public void SharedSectionsHaveContinuousNormalsPaintAndCollision()
        {
            var args = Request();
            var preview = Run(args);
            AssertOk(preview);
            Assert.IsNull(GameObject.Find(name));
            Assert.AreEqual(81, preview["cameraSamples"]);
            Assert.AreEqual(1920, preview["triangles"]);
            Assert.LessOrEqual((float)preview["maxRailSpacing"], 4.0001f);
            Assert.LessOrEqual((float)preview["maxGrade"], .3f);
            Assert.LessOrEqual((float)preview["maxSeam"], .0001f);
            Apply(args);
            var root = GameObject.Find(name).transform;
            Mesh previous = null;
            for (int i = 0; i < 5; i++)
            {
                var deck = root.Find("Deck-" + i);
                var mesh = deck.GetComponent<MeshFilter>().sharedMesh;
                Assert.AreEqual(mesh, deck.GetComponent<MeshCollider>().sharedMesh);
                Assert.AreEqual(34, mesh.vertexCount);
                var trim = root.Find("Trim-" + i).GetComponent<MeshFilter>().sharedMesh;
                Assert.AreEqual(2, trim.subMeshCount);
                Assert.Greater(trim.GetTriangles(1).Length, 0);
                if (previous)
                    for (int j = 0; j < 2; j++)
                    {
                        Assert.Less(Vector3.Distance(previous.vertices[32+j], mesh.vertices[j]), .0001f);
                        Assert.Less(Vector3.Distance(previous.normals[32+j], mesh.normals[j]), .0001f);
                    }
                previous = mesh;
            }
            Undo.PerformUndo();
            Assert.IsTrue(root == null);
        }

        [Test]
        public void KnotEditPreservesUntouchedMeshesAndUnownedContentAndUndoRestoresGeometry()
        {
            var built = Apply(Request());
            var root = GameObject.Find(name).transform;
            var first = root.Find("Deck-0").GetComponent<MeshFilter>();
            var last = root.Find("Deck-4").GetComponent<MeshFilter>();
            var oldFirst = first.sharedMesh;
            var oldLast = last.sharedMesh;
            var manual = new GameObject("Hand placed lamp");
            manual.transform.SetParent(first.transform, false);
            var edit = Edit(built);
            var receipt = Apply(edit);
            CollectionAssert.AreEqual(new[] { "Deck-0", "Deck-1", "Deck-2" }, (string[])receipt["changedSections"]);
            Assert.AreNotEqual(oldFirst, first.sharedMesh);
            Assert.AreEqual(oldLast, last.sharedMesh);
            Assert.AreEqual(first.transform, manual.transform.parent);
            var clean = Run(edit);
            AssertOk(clean);
            Assert.AreEqual(0, clean["updateCount"]);
            Assert.AreEqual(true, Apply(edit)["unchanged"]);
            Undo.PerformUndo();
            Assert.AreEqual(oldFirst, first.sharedMesh);
            Assert.AreEqual(oldFirst, first.GetComponent<MeshCollider>().sharedMesh);
            Assert.AreEqual(oldLast, last.sharedMesh);
            Assert.AreEqual(first.transform, manual.transform.parent);
        }

        [Test]
        public void RejectsStaleCommandsAndHandEditedGeometry()
        {
            var built = Apply(Request());
            var edit = Edit(built);
            var plan = Run(edit);
            AssertOk(plan);
            var root = GameObject.Find(name).transform;
            var deck = root.Find("Deck-0");
            deck.name = "Renamed";
            AssertError(Run(new Map(edit) { ["action"] = "apply", ["expectedPlanHash"] = plan["planHash"] }), "STALE_PLAN");
            var mesh = deck.GetComponent<MeshFilter>().sharedMesh;
            var points = mesh.vertices;
            points[0] += Vector3.up;
            mesh.vertices = points;
            AssertError(Run(edit), "INVALID_ARGS");
            Assert.AreEqual(points[0], mesh.vertices[0]);
        }

        [Test]
        public void InvalidGradeDegenerateAndOverlappingCorridorsAreRejected()
        {
            var args = Request();
            var spline = (Map)args["spline"];
            spline["maxGrade"] = .01;
            AssertError(Run(args), "INVALID_ARGS");
            spline.Remove("maxGrade");
            spline["knots"] = L(K(0,0,0), K(0,0,0));
            AssertError(Run(args), "INVALID_ARGS");
            spline["knots"] = L(K(-25,0,-25), K(25,0,25), K(25,0,-25), K(-25,0,25));
            args["width"] = 2;
            AssertError(Run(args), "INVALID_ARGS");
            Assert.IsNull(GameObject.Find(name));
        }

        [Test]
        public void CameraTrackFollowsPackageCapabilities()
        {
            var args = Request();
            var initial = Run(args);
            AssertOk(initial);
            ((Map)args["spline"])["nativeCamera"] = true;
            if (!(bool)initial["nativeAvailable"])
            {
                AssertError(Run(args), "NOT_SUPPORTED");
                Assert.IsNull(GameObject.Find(name));
                return;
            }
            var built = Apply(args);
            var track = GameObject.Find(name).transform.Find("CameraPath");
            Assert.IsTrue(track.GetComponents<Component>().Any(c => c.GetType().FullName == "UnityEngine.Splines.SplineContainer"));
            var moved = Apply(Edit(built));
            Assert.AreEqual(built["cameraId"], moved["cameraId"]);
            Assert.AreNotEqual(built["cameraHash"], moved["cameraHash"]);
        }

#if UNITY_MCP_HAS_TERRAIN
        [Test, Category("WritesProjectAssets")]
        public void CorridorPaintAndVegetationAreBoundedAndUndoRestoresAllLayers()
        {
            folder=AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets","__RoadSurface"+Guid.NewGuid().ToString("N")));
            var data=new TerrainData { heightmapResolution=65, alphamapResolution=64, size=new Vector3(64,20,64) };
            var terrain=Terrain.CreateTerrainGameObject(data);
            var grass=new Texture2D(4,4);
            var baseLayer=new TerrainLayer{diffuseTexture=grass};
            var roadLayer=new TerrainLayer{diffuseTexture=grass};
            var tree=GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            try
            {
                var prefab=PrefabUtility.SaveAsPrefabAsset(tree,folder+"/Tree.prefab");
                data.treePrototypes=new[]{new TreePrototype{prefab=prefab}};
                TreeInstance Tree(float x)=>new TreeInstance{position=new Vector3(x,0,.5f),heightScale=1,widthScale=1,
                    color=Color.white,lightmapColor=Color.white};
                data.SetTreeInstances(new[]{Tree(.5f),Tree(.25f)},false);
                data.terrainLayers=new[]{baseLayer,roadLayer};
                var alpha=new float[64,64,2];
                for(int z=0;z<64;z++) for(int x=0;x<64;x++) alpha[z,x,0]=1;
                data.SetAlphamaps(0,0,alpha);
                data.SetDetailResolution(64,8);
                data.detailPrototypes=new[]{new DetailPrototype{prototypeTexture=grass,renderMode=DetailRenderMode.GrassBillboard}};
                var density=new int[64,64];
                density[32,32]=density[32,16]=4;
                data.SetDetailLayer(0,0,0,density);
                var args=D(("recipe","road"),("name",name),("width",4),("spline",D(
                    ("knots",L(K(32,2,12),K(32,2,52))),("grading",D(("terrainId",ToolRegistry.GetObjectId(terrain)),
                        ("paintLayer",1),("clearTrees",true),("clearDetails",true))))));
                var preview=Run(args);
                AssertOk(preview);
                Assert.AreEqual(2,data.treeInstanceCount);
                Assert.AreEqual(0,data.GetAlphamaps(32,32,1,1)[0,0,1]);
                Apply(args);
                Assert.AreEqual(1,data.treeInstanceCount);
                Assert.AreEqual(.25f,data.treeInstances[0].position.x);
                Assert.Greater(data.GetAlphamaps(32,32,1,1)[0,0,1],.99f);
                Assert.AreEqual(0,data.GetAlphamaps(16,32,1,1)[0,0,1]);
                Assert.AreEqual(0,data.GetDetailLayer(32,32,1,1,0)[0,0]);
                Assert.AreEqual(4,data.GetDetailLayer(16,32,1,1,0)[0,0]);
                Undo.PerformUndo();
                Assert.AreEqual(2,data.treeInstanceCount);
                Assert.AreEqual(4,data.GetDetailLayer(32,32,1,1,0)[0,0]);
                Assert.AreEqual(0,data.GetAlphamaps(32,32,1,1)[0,0,1]);
            }
            finally
            {
                Object.DestroyImmediate(tree); Object.DestroyImmediate(terrain); Object.DestroyImmediate(data);
                Object.DestroyImmediate(baseLayer); Object.DestroyImmediate(roadLayer); Object.DestroyImmediate(grass);
            }
        }

        [Test]
        public void GradingPreviewsCutAndFillChecksTheTerrainAndUndoesBothChanges()
        {
            var data = new TerrainData { heightmapResolution=65, size=new Vector3(64,20,64) };
            var terrain = Terrain.CreateTerrainGameObject(data);
            try
            {
                var heights = new float[65,65];
                for (int z=0;z<65;z++)
                    for (int x=0;x<65;x++) heights[z,x]=z<32 ? .2f : .45f;
                data.SetHeights(0,0,heights);
                var original = data.GetHeights(0,0,65,65);
                var grading = D(("terrainId",ToolRegistry.GetObjectId(terrain)),("maxFill",1));
                var args = D(("recipe","road"),("name",name),("width",4),("spline",D(
                    ("knots",L(K(32,6,12),K(32,6,52))),("grading",grading))));
                var plan = Run(args);
                AssertOk(plan);
                var gradingPlan = (Map)plan["grading"];
                Assert.Greater((double)gradingPlan["estimatedCutVolume"],0);
                Assert.Greater((double)gradingPlan["estimatedFillVolume"],0);
                Assert.AreEqual(false,gradingPlan["withinLimits"]);
                AssertError(Run(new Map(args){ ["action"]="apply", ["expectedPlanHash"]=plan["planHash"] }),"INVALID_ARGS");
                Assert.IsNull(GameObject.Find(name));
                grading["maxFill"] = 4;
                plan = Run(args);
                data.SetHeights(32,40,new float[,]{{.46f}});
                AssertError(Run(new Map(args){ ["action"]="apply", ["expectedPlanHash"]=plan["planHash"] }),"STALE_PLAN");
                data.SetHeights(32,40,new float[,]{{original[40,32]}});
                var built = Apply(args);
                Assert.AreEqual(5.9f,data.GetHeight(32,40),.003f);
                Assert.AreEqual(5.9f,data.GetHeight(32,20),.003f);
                Assert.AreEqual(original[40,25],data.GetHeights(25,40,1,1)[0,0]);
                var repeat = D(("rootId",built["rootId"]),("recipe","road"),("spline",D(("grading",grading))));
                Assert.AreEqual(true,Apply(repeat)["unchanged"]);
                Undo.PerformUndo();
                Assert.IsNull(GameObject.Find(name));
                CollectionAssert.AreEqual(original,data.GetHeights(0,0,65,65));
            }
            finally { Object.DestroyImmediate(terrain); Object.DestroyImmediate(data); }
        }
#endif

        [Test, Category("WritesProjectAssets")]
        public void PostInstancesStayConnectedAcrossEditsAndRetirementProtectsOverrides()
        {
            folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "__Road" + Guid.NewGuid().ToString("N")));
            string path = folder + "/Post.prefab";
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            GameObject prefab;
            try { prefab = PrefabUtility.SaveAsPrefabAsset(cube, path); }
            finally { Object.DestroyImmediate(cube); }
            var args = Request();
            ((Map)args["spline"])["railPrefab"] = path;
            var built = Apply(args);
            var root = GameObject.Find(name).transform;
            var post = root.Find("Post-0-L-1");
            var before = post.position;
            Apply(Edit(built));
            Assert.AreSame(post, root.Find("Post-0-L-1"));
            Assert.Greater(Vector3.Distance(before, post.position), .01f);
            Assert.AreEqual(prefab, PrefabUtility.GetCorrespondingObjectFromSource(post.gameObject));
            var extra = new GameObject("Attached lamp");
            extra.transform.SetParent(post, false);
            var shorten = D(("recipe","road"), ("rootId",built["rootId"]), ("spline", D(
                ("knots", L(K(0,0,0), K(0,0,10))), ("railSpacing", 20))));
            var retired = root.Find("Post-1-L-1");
            extra.transform.SetParent(retired, false);
            AssertError(Run(shorten), "INVALID_ARGS");
            Assert.AreSame(retired, extra.transform.parent);
        }
    }
}
#endif
