#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class VisualAssetPreviewTests
    {
        string folder;

        [SetUp]
        public void SetUp()
        {
            string name = "Visual_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", name);
            folder = "Assets/" + name;
        }

        [TearDown]
        public void TearDown() => AssetDatabase.DeleteAsset(folder);

        static Map Render(string path,string guid,string previous = "")
        {
            var args = new Map {
                ["action"] = "thumbnails",
                ["assets"] = new List<object> { new Map {
                    ["path"] = path, ["guid"] = guid, ["dependencyHash"] = previous } } };
            var result = (Map)ToolRegistry.Execute("asset_preview", args);
            Assert.IsFalse(result.ContainsKey("error"), MiniJSON.Serialize(result));
            return (Map)((List<object>)result["items"])[0];
        }

        [Test]
        public void RendersGeometryReusesUnchangedHashAndTracksMovedAndReplacedMesh()
        {
            string path = folder+"/A.prefab", moved = folder+"/B.prefab", meshPath = folder+"/Shape.asset";
            var preview = UnityEditor.SceneManagement.EditorSceneManager.NewPreviewScene();
            try
            {
                var root = new GameObject("Fixture");
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root,preview);
                var mesh = new Mesh {
                    vertices = new[] { Vector3.zero,Vector3.right,Vector3.up },
                    triangles = new[] { 0,1,2 }
                };
                AssetDatabase.CreateAsset(mesh,meshPath);
                root.AddComponent<MeshFilter>().sharedMesh = mesh;
                root.AddComponent<MeshRenderer>();
                Assert.IsTrue(PrefabUtility.SaveAsPrefabAsset(root,path));
                string guid = AssetDatabase.AssetPathToGUID(path);
                var initial = Render(path,guid);
                Assert.AreEqual(1,initial["triangles"]);
                Assert.AreEqual(4096,Convert.FromBase64String((string)initial["rgba"]).Length);
                var cached = Render(path,guid,(string)initial["dependencyHash"]);
                Assert.AreEqual(true,cached["unchanged"]);
                Assert.IsFalse(cached.ContainsKey("rgba"));
                Assert.AreEqual("",AssetDatabase.MoveAsset(path,moved));
                Assert.AreEqual(guid,AssetDatabase.AssetPathToGUID(moved));
                Assert.AreEqual(true,Render(path,guid)["unavailable"]);
                var same = Render(moved,guid);
                Assert.AreEqual(initial["rgba"],same["rgba"]);
                mesh.vertices = new[] { Vector3.zero,Vector3.right*3,Vector3.up };
                EditorUtility.SetDirty(mesh);
                AssetDatabase.SaveAssetIfDirty(mesh);
                AssetDatabase.ImportAsset(meshPath,ImportAssetOptions.ForceSynchronousImport);
                var revised = Render(moved,guid,(string)same["dependencyHash"]);
                Assert.IsTrue(revised.ContainsKey("rgba"),MiniJSON.Serialize(revised));
                Assert.AreNotEqual(same["rgba"],revised["rgba"]);
                Assert.AreNotEqual(same["dependencyHash"],revised["dependencyHash"]);
            }
            finally { UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(preview); }
        }

        [Test]
        public void RejectsPathsOutsideAssetsAndOverlongBatches()
        {
            foreach (var path in new[] {"Assets/../Bad.prefab","Packages/P/Bad.prefab","Assets/Code.cs"})
            {
                var result = (Map)ToolRegistry.Execute("asset_preview",new Map {
                    ["action"]="thumbnails", ["assets"]=new List<object> { new Map {
                        ["path"]=path,["guid"]=Guid.NewGuid().ToString("N") } } });
                Assert.IsTrue(result.ContainsKey("error"));
            }
            var tooMany = new List<object>();
            for (int i=0;i<17;i++) tooMany.Add(new Map());
            Assert.Throws<ArgumentException>(()=>VisualAssetPreview.Run(new Map { ["assets"]=tooMany }));
        }
    }
}
#endif
