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
    public sealed class VfxMeshSdfTests
    {
        [Test]
        public void MemoryAndResolutionAreBoundedBeforeAllocation()
        {
            long cost=VfxGraphTools.SdfBudget(64,40000);
            Assert.Greater(cost,64*64*64*2);
            Assert.Less(cost,96L*1024*1024);
            Assert.Throws<ArgumentException>(()=>VfxGraphTools.SdfBudget(1024,12));
            Assert.Throws<ArgumentException>(()=>VfxGraphTools.SdfBudget(64,40001));
        }

        [Test]
        public void ParityRestoresSolidInteriorWithoutChangingDistanceMagnitude()
        {
            var cube=GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                var mesh=cube.GetComponent<MeshFilter>().sharedMesh;
                var values=new ushort[8*8*8];
                for(int i=0;i<values.Length;i++) values[i]=0x3c00;
                Assert.AreEqual(64,VfxGraphTools.ResolveSdfSigns(mesh,8,Vector3.zero,2,values));
                for(int z=0;z<8;z++)
                for(int y=0;y<8;y++)
                for(int x=0;x<8;x++)
                {
                    bool inside=x>=2 && x<6 && y>=2 && y<6 && z>=2 && z<6;
                    Assert.AreEqual(inside ? 0xbc00 : 0x3c00, values[x+8*(y+8*z)]);
                }
                Assert.AreEqual(0,VfxGraphTools.ResolveSdfSigns(mesh,8,Vector3.zero,2,values));
            }
            finally { Object.DestroyImmediate(cube); }
        }

        [Test]
        public void VoxelCrossingUsesTheMeshFrameAndRejectsAnEmptyField()
        {
            var field=new Texture3D(4,4,4,TextureFormat.RGBAFloat,false);
            try
            {
                var pixels=new Color[64];
                for(int i=0;i<pixels.Length;i++) pixels[i]=new Color(.25f,0,0,1);
                field.SetPixels(pixels);
                field.Apply();
                Assert.Throws<ArgumentException>(()=>VfxGraphTools.SdfEvidence(field,Vector3.zero,2));
                pixels[21]=new Color(-.25f,0,0,1);
                field.SetPixels(pixels);
                field.Apply();
                var result=VfxGraphTools.SdfEvidence(field,new Vector3(3,4,5),2);
                Assert.AreEqual(1,result["insideVoxels"]);
                Assert.AreEqual(-.5f,((Map)result["inside"])["localDistance"]);
                CollectionAssert.AreEqual(new[]{2.5f,3.75f,4.75f},(float[])result["zeroCrossing"]);
            }
            finally { Object.DestroyImmediate(field); }
        }

        [Test]
        public void RejectsOpenSurfaceBeforeBaking()
        {
            var plane=GameObject.CreatePrimitive(PrimitiveType.Quad);
            try
            {
                var ex=Assert.Throws<ArgumentException>(()=>MeshTopologyAuthoring.Audit(plane.GetComponent<MeshFilter>().sharedMesh,true,false));
                StringAssert.Contains("closed",ex.Message);
            }
            finally { Object.DestroyImmediate(plane); }
        }

        [Test, Category("WritesProjectAssets")]
        public void BakeRequiresHardwareAndMatchingReviewAndLeavesSharedMeshAlone()
        {
            int VoxelMaterials() => Array.FindAll(Resources.FindObjectsOfTypeAll<Material>(),
                m=>m && m.shader && m.shader.name=="Hidden/VoxelizeShader" && !EditorUtility.IsPersistent(m)).Length;
            var cube=GameObject.CreatePrimitive(PrimitiveType.Cube);
            var mesh=cube.GetComponent<MeshFilter>().sharedMesh;
            var targetFlags=mesh.vertexBufferTarget;
            var folder="Assets/__Field"+Guid.NewGuid().ToString("N");
            string path=folder+"/Field.asset";
            var settings=D(("resolution",32));
            var request=D(("action","bake_sdf"),("target",ToolRegistry.GetObjectId(cube)),("path",path),("sdf",settings));
            Map Run() => (Map)VfxGraphTools.ManageVfxGraph(request);
            try
            {
                var preview=Run();
                if (preview.TryGetValue("code",out var code) && Equals(code,"NOT_SUPPORTED"))
                {
                    Assert.IsFalse(File.Exists(path));
                    return;
                }
                AssertOk(preview);
                Assert.IsFalse(File.Exists(path));
                settings["expectedPlanHash"]=preview["planHash"];
                settings["resolution"]=16;
                AssertError(Run(),"STALE_PLAN");
                settings["resolution"]=32;
                request["dryRun"]=true;
                Assert.AreEqual(false,Run()["applied"]);
                Assert.IsFalse(File.Exists(path));
                request.Remove("dryRun");
                int before=VoxelMaterials();
                var receipt=Run();
                AssertOk(receipt);
                Assert.AreEqual(before,VoxelMaterials(),"The SDF baker left temporary ray-map materials behind.");
                Assert.AreEqual(true,receipt["applied"]);
                var texture=AssetDatabase.LoadAssetAtPath<Texture3D>(path);
                Assert.AreEqual(32,texture.depth);
                Assert.Less(texture.GetPixelBilinear(.5f,.5f,.5f).r,0);
                Assert.Greater(texture.GetPixel(0,0,0).r,0);
                Assert.AreEqual(targetFlags,mesh.vertexBufferTarget);
                AssertError(Run(),"INVALID_ARGS");
            }
            finally
            {
                Object.DestroyImmediate(cube);
                if (AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
            }
        }
    }
}
#endif
