#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Object = UnityEngine.Object;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    [Category("WritesProjectAssets")]
    public sealed class MeshTopologyTests
    {
        string folder, name;
        string Path => folder + "/Wall.asset";
        [SetUp]
        public void Setup()
        {
            name="Wall"+Guid.NewGuid().ToString("N");
            folder=AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets",name));
        }
        [TearDown]
        public void Clean()
        {
            var root=GameObject.Find(name);
            if(root) Object.DestroyImmediate(root);
            AssetDatabase.DeleteAsset(folder);
        }
        static Map Call(Map args) => (Map)MeshTopologyAuthoring.Run(args);
        Map Request(string op="opening") => D(("name",name),("size",L(6,4,.5)),
            ("topology",D(("op",op),("path",Path),("bevel",.06))));
        static Map Apply(Map args)
        {
            var plan=Call(args); AssertOk(plan);
            ((Map)args["topology"])["expectedPlanHash"]=plan["planHash"];
            var result=Call(args); AssertOk(result);
            Assert.AreEqual(true,result["applied"]);
            return result;
        }

        [TestCase(0)]
        [TestCase(.5f)]
        public void BeveledOpeningSurvivesReimportAndHasClearCollider(float sill)
        {
            var args=Request();
            var spec=(Map)args["topology"];
            spec["width"]=2; spec["height"]=2.5; spec["sill"]=sill;
            var result=Apply(args);
            Assert.AreEqual(sill==0?9:12,result["bridgeQuads"]);
            var go=GameObject.Find(name);
            var col=go.GetComponent<MeshCollider>();
            Physics.SyncTransforms();
            bool Hits(float x,float y) => col.Raycast(new Ray(new Vector3(x,y,-1),Vector3.forward),out _,3);
            Assert.IsFalse(Hits(0,0));
            Assert.IsTrue(Hits(-2,0));
            Assert.IsTrue(Hits(0,1.8f));
            Assert.AreEqual(sill>0,Hits(0,-1.8f));
            Assert.AreEqual(2,go.GetComponent<MeshRenderer>().sharedMaterials.Length);
            AssetDatabase.ImportAsset(Path,ImportAssetOptions.ForceSynchronousImport|ImportAssetOptions.ForceUpdate);
            var saved=AssetDatabase.LoadAssetAtPath<Mesh>(Path);
            var audit=MeshTopologyAuthoring.Audit(saved,true,true);
            Assert.AreEqual(0,audit["boundaryEdges"]);
            Assert.AreEqual(((Map)result["mesh"])["meshHash"],audit["meshHash"]);
            AssertError(Call(args),"INVALID_ARGS");
        }

        [Test]
        public void RejectsStaleOrUnsafeCutsWithoutChangingSharedSource()
        {
            var first=GameObject.CreatePrimitive(PrimitiveType.Cube);
            var second=GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                var shared=first.GetComponent<MeshFilter>().sharedMesh;
                var args=Request();
                args.Remove("size");
                args["target"]=ToolRegistry.GetObjectId(first);
                var spec=(Map)args["topology"];
                var plan=Call(args); AssertOk(plan);
                Assert.IsFalse(File.Exists(Path));
                spec["expectedPlanHash"]=plan["planHash"];
                spec["offset"]=.05;
                AssertError(Call(args),"STALE_PLAN");
                spec["bevel"]=.6;
                AssertError(Call(args),"INVALID_ARGS");
                Assert.IsFalse(File.Exists(Path));
                spec.Remove("expectedPlanHash"); spec["bevel"]=.03;
                Apply(args);
                Assert.AreEqual(shared,second.GetComponent<MeshFilter>().sharedMesh);
                Assert.AreEqual(shared,first.GetComponent<MeshFilter>().sharedMesh);
                Assert.AreEqual(12,shared.triangles.Length/3);
            }
            finally { Object.DestroyImmediate(first); Object.DestroyImmediate(second); }
        }

        [Test]
        public void ChamferThenSubdividePreservesVolume()
        {
            var result=Apply(Request("bevel"));
            var audit=(Map)result["mesh"];
            Assert.AreEqual(44,audit["triangles"]);
            var args=D(("topology",D(("op","subdivide"),("source",Path),("path",folder+"/Detail.asset"))));
            var detail=(Map)Apply(args)["mesh"];
            Assert.AreEqual(176,detail["triangles"]);
            Assert.AreEqual((double)audit["volume"],(double)detail["volume"],.0001);
        }

        [Test]
        public void BridgeTwoBoundaryLoopsRejectsReversedCorrespondence()
        {
            var mesh=new Mesh { vertices=new[] {
                new Vector3(0,0,0),new Vector3(1,0,0),new Vector3(1,1,0),new Vector3(0,1,0),
                new Vector3(0,0,1),new Vector3(1,0,1),new Vector3(1,1,1),new Vector3(0,1,1) },
                triangles=new[]{0,2,1,0,3,2,4,5,6,4,6,7} };
            string source=folder+"/Caps.asset";
            AssetDatabase.CreateAsset(mesh,source);
            var spec=D(("op","bridge"),("source",source),("path",Path),("first",L(0,1,2,3)),("second",L(7,6,5,4)));
            var args=D(("topology",spec));
            AssertError(Call(args),"INVALID_ARGS");
            spec["second"]=L(4,5,6,7);
            var audit=(Map)Apply(args)["mesh"];
            Assert.AreEqual(12,audit["triangles"]);
            Assert.AreEqual(1,(double)audit["volume"],.0001);
        }
    }
}
#endif
