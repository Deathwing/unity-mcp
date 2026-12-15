#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object=UnityEngine.Object;
using Map=System.Collections.Generic.Dictionary<string,object>;
namespace UnityMCP.Tests
{
    public class AssetPipelineToolsTests
    {
        static Map Call(Map args)=>(Map)ToolRegistry.Execute("asset_pipeline",args);
        static Map Apply(Map args)
        {
            args["action"]="preview"; var preview=Call(args);
            Assert.IsFalse(preview.ContainsKey("error"),MiniJSON.Serialize(preview));
            args["expectedPlanHash"]=preview["planHash"]; args["action"]="apply";
            var result=Call(args); Assert.IsFalse(result.ContainsKey("error"),MiniJSON.Serialize(result)); return result;
        }
        [Test] public void PackUsesRedSamplesAndDocumentedConstants()
        {
            var a=new[]{new Color32(20,30,40,50)};
            var b=new[]{new Color32(60,70,80,90)};
            var output=AssetPipelineTools.Pack(new[]{a,null,b,null},1);
            Assert.AreEqual(new Color32(20,0,60,255),output[0]);
        }
        [Test] public void CreatesBoxFromLocalBoundsAndRefusesDuplicate()
        {
            var go=GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                Object.DestroyImmediate(go.GetComponent<Collider>());
                var args=new Map{["operation"]="addBoxCollider",["target"]=ToolRegistry.GetObjectId(go)};
                Apply(args); Assert.AreEqual(Vector3.one,go.GetComponent<BoxCollider>().size);
                Assert.AreEqual("COLLIDER_EXISTS",Call(args)["code"]);
            }
            finally{Object.DestroyImmediate(go);}
        }
        [Test] public void RequiresDistinctLodGeometryAndCreatesDescendingLevels()
        {
            var root=new GameObject("LOD fixture");
            try
            {
                var high=GameObject.CreatePrimitive(PrimitiveType.Sphere); high.transform.SetParent(root.transform);
                var low=GameObject.CreatePrimitive(PrimitiveType.Cube); low.transform.SetParent(root.transform);
                var levels=new List<object> {new Map{["height"]=.6,["renderer"]=ToolRegistry.GetObjectId(high)},new Map{["height"]=.1,["renderer"]=ToolRegistry.GetObjectId(high)}};
                var args=new Map{["action"]="preview",["operation"]="setupLods",["levels"]=levels,["target"]=ToolRegistry.GetObjectId(root)};
                Assert.IsTrue(Call(args).ContainsKey("error")); Assert.IsNull(root.GetComponent<LODGroup>());
                ((Map)levels[1])["renderer"]=ToolRegistry.GetObjectId(low);
                Apply(args); Assert.AreEqual(2,root.GetComponent<LODGroup>().lodCount);
            }
            finally{Object.DestroyImmediate(root);}
        }
        [Test] public void ReimportsModelAndReportsGeometry()
        {
            string name="PipelineModel_"+Guid.NewGuid().ToString("N");
            var root="Assets/"+name; AssetDatabase.CreateFolder("Assets",name);
            var path=root+"/Triangle.obj";
            string checkpoint=null;
            try
            {
                File.WriteAllText(path,"o Triangle\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
                AssetDatabase.ImportAsset(path,ImportAssetOptions.ForceSynchronousImport);
                var importer=(ModelImporter)AssetImporter.GetAtPath(path); bool value=!importer.isReadable;
                var args=new Map{["operation"]="modelImport",["path"]=path,["settings"]=new Map{["isReadable"]=value}};
                var result=Apply(args); checkpoint=(string)result["checkpoint"];
                Assert.AreEqual(value,((ModelImporter)AssetImporter.GetAtPath(path)).isReadable);
                var inspected=Call(new Map{["action"]="inspect",["path"]=path});
                Assert.Greater((int)inspected["meshCount"],0);
            }
            finally
            {
                if(checkpoint!=null) AssetCheckpointTools.Run(new Map{["action"]="delete",["confirm"]=true,["checkpoint"]=checkpoint});
                AssetDatabase.DeleteAsset(root);
            }
        }
    }
}
#endif
